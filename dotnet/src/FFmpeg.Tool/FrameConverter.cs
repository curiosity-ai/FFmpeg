using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>
/// Adapts decoded frames to what an encoder accepts. Audio: SwResample through <see cref="AudioAdapter"/>, or
/// a filter graph with -af, and re-chunking to the encoder's frame size. Video: always a filter graph (<see cref="FilterChain"/>).
/// </summary>
internal sealed class FrameConverter : IDisposable
{
    public CodecParameters OutputParameters { get; }
    /// <summary>Encoder frame size in samples (0 = pass frames through).</summary>
    public int FrameSize { get; set; }

    private readonly Queue<Frame> _out = new();
    private readonly Queue<Frame> _converted = new();
    private AudioAdapter? _audio;
    private byte[][] _fifo = [];   // per plane
    private int _fifoSamples;
    private long _fifoPts = FFConst.NoPts;
    /// <summary>Encoder time base for audio frames.</summary>
    public Rational TimeBase { get; set; } = new(0, 1);

    private ToolOptions? _options;

    private FrameConverter(CodecParameters p) => OutputParameters = p;

    public static FrameConverter Create(ToolOptions o, EncoderInfo enc, Frame f, MediaStream st, CodecParameters? decoder = null)
    {
        var p = new CodecParameters { SampleAspectRatio = f.SampleAspectRatio, FrameRate = st.AvgFrameRate, CodecId = enc.Id };
        if (f.IsVideo)
        {
            var chain = FilterChain.CreateVideo(o, enc, f, st);
            var l = chain.Link;
            p.CodecType = MediaType.Video;
            (p.Width, p.Height, p.PixelFormat, p.SampleAspectRatio, p.FrameRate) = (l.Width, l.Height, l.PixelFormat, CheckedSar(l.Width, l.Height, l.Sar), l.FrameRate);
            (p.ColorRange, p.ColorPrimaries, p.ColorTransfer, p.ColorSpace, p.ChromaLocation) = (l.ColorRange, f.ColorPrimaries, f.ColorTransfer, l.ColorSpace, l.ChromaLocation);
            p.BitsPerRawSample = chain.IsMetadataOnly ? st.Par.BitsPerRawSample : 0;
            return new(p) { _chain = chain, _options = o };
        }
        p.CodecType = MediaType.Audio;
        FrameConverter c;
        if (o.AudioFilter is not null)
        {
            c = new(p) { _chain = FilterChain.CreateAudio(o, enc, f), _pool = new() };
            var l = c._chain.Link;
            (p.SampleFormat, p.SampleRate, p.ChannelLayout) = (l.SampleFormat, l.SampleRate, l.Layout);
            c._frameTimeBase = l.TimeBase;
            p.BitsPerRawSample = c._chain.IsMetadataOnly ? Math.Min((decoder ?? st.Par).BitsPerRawSample, p.SampleFormat.BytesPerSample * 8) : 0;
        }
        else
        {
            c = new(p) { _audio = AudioAdapter.Create(o, enc, f, p) };
            c._frameTimeBase = new(1, p.SampleRate);
            p.BitsPerRawSample = c._audio.IsPassThrough(f) ? Math.Min((decoder ?? st.Par).BitsPerRawSample, p.SampleFormat.BytesPerSample * 8) : 0;
            if (enc.FrameSizeFromInput) p.FrameSize = o.OutputOptions.GetInt("frame_size", c._audio.IsPassThrough(f) ? f.SampleCount : ConvertedSize(o, enc, f, st.Par));
        }
        // encoders without AV_CODEC_CAP_VARIABLE_FRAME_SIZE get the size of the first frame unless -frame_size is given
        if (enc.FrameSizeFromInput && p.FrameSize == 0) p.FrameSize = o.OutputOptions.GetInt("frame_size", f.SampleCount);
        return c;
    }

    /// <summary>Samples in the first converted frame, found with a trial conversion.</summary>
    private static int ConvertedSize(ToolOptions o, EncoderInfo enc, Frame f, CodecParameters par)
    {
        using var trial = AudioAdapter.Create(o, enc, f, par.Clone());
        using var copy = new Frame();
        copy.Ref(f);
        var q = new Queue<Frame>();
        trial.Send(copy, q);
        int size = q.TryPeek(out var first) ? first.SampleCount : f.SampleCount;
        foreach (var x in q) x.Dispose();
        return size;
    }

    /// <summary>avcodec_open2 drops aspect ratios that av_image_check_sar refuses.</summary>
    private static Rational CheckedSar(int w, int h, Rational sar)
    {
        if (sar.Den <= 0 || sar.Num < 0) return new(0, 1);
        if (sar.Num == 0 || sar.Num == sar.Den) return sar;
        long scaled = sar.Num < sar.Den ? MathUtil.RescaleRnd(w, sar.Num, sar.Den, Rounding.Zero) : MathUtil.RescaleRnd(h, sar.Den, sar.Num, Rounding.Zero);
        return scaled > 0 ? sar : new(0, 1);
    }

    private FilterChain? _chain;
    private Rational _frameTimeBase;
    private Stack<Frame>? _pool;

    /// <summary>Copies what the encoder takes from the first frame it gets (enc_open).</summary>
    public void UpdateVideoParameters(Frame f)
    {
        var p = OutputParameters;
        (p.Width, p.Height, p.SampleAspectRatio) = (f.Width, f.Height, CheckedSar(f.Width, f.Height, f.SampleAspectRatio));
        (p.ColorRange, p.ColorPrimaries, p.ColorTransfer, p.ColorSpace, p.ChromaLocation) = (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation);
        bool tff = (f.Flags & FrameFlags.TopFieldFirst) != 0, mjpeg = p.CodecId == CodecId.Mjpeg;
        bool interlaced = (f.Flags & FrameFlags.Interlaced) != 0 || _options!.OutputOptions.TryGetValue("flags", out var fl) && (fl.Contains("ilme") || fl.Contains("ildct"));
        p.FieldOrder = !interlaced ? FieldOrder.Progressive : mjpeg ? (tff ? FieldOrder.TT : FieldOrder.BB) : tff ? FieldOrder.TB : FieldOrder.BT;
    }

    /// <summary>Takes over the frame. <paramref name="duration"/> is the time it covers, in its own time base.</summary>
    public void Send(Frame f, long duration)
    {
        if (_chain is null)
        {
            _audio!.Send(f, _converted);
            ForwardAudio();
            return;
        }
        _chain.OutputTimeBase = f.IsVideo ? TimeBase : new(0, 1);
        _chain.InputEnd = f.Pts == FFConst.NoPts ? f.Pts : f.Pts + (f.IsVideo ? duration : f.SampleCount);
        _chain.Send(f);
        PullAudioChain();
    }

    private Frame NewFrame() => _audio?.NewFrame() ?? (_pool!.TryPop(out var f) ? f : new());
    private void Recycle(Frame f)
    {
        if (_audio is not null) { _audio.Recycle(f); return; }
        f.Unref();
        _pool?.Push(f);
    }

    private void PullAudioChain()
    {
        if (OutputParameters.CodecType != MediaType.Audio) return;
        while (true)
        {
            var r = NewFrame();
            if (!_chain!.TryReceive(r)) { Recycle(r); break; }
            _converted.Enqueue(r);
        }
        ForwardAudio();
    }

    private void ForwardAudio()
    {
        var tb = _frameTimeBase;
        while (_converted.TryDequeue(out var c))
        {
            if (TimeBase.Num != 0 && TimeBase != tb && c.Pts != FFConst.NoPts) c.Pts = MathUtil.RescaleQ(c.Pts, tb, TimeBase);
            if (FrameSize <= 0 || _fifoSamples == 0 && c.SampleCount == FrameSize) { _out.Enqueue(c); continue; }
            Rechunk(c);
            Recycle(c);
        }
    }

    private int UnitBytes => OutputParameters.SampleFormat.BytesPerSample * (OutputParameters.SampleFormat.IsPlanar ? 1 : OutputParameters.ChannelLayout.Channels);

    private void Rechunk(Frame f)
    {
        if (_fifo.Length == 0) _fifo = [.. Enumerable.Range(0, f.PlaneCount).Select(_ => new byte[FrameSize * UnitBytes])];
        long pts = f.Pts;
        int pos = 0;
        while (pos < f.SampleCount)
        {
            int n = Math.Min(FrameSize - _fifoSamples, f.SampleCount - pos);
            if (_fifoSamples == 0) _fifoPts = pts;
            if (pts != FFConst.NoPts) pts += TimeBase.Num == 0 ? n : MathUtil.RescaleQ(n, new(1, OutputParameters.SampleRate), TimeBase);
            for (int p = 0; p < f.PlaneCount; p++)
                f.AudioData(p).Slice(pos * UnitBytes, n * UnitBytes).CopyTo(_fifo[p].AsSpan(_fifoSamples * UnitBytes));
            pos += n;
            _fifoSamples += n;
            if (_fifoSamples == FrameSize) EmitFifo();
        }
    }

    private void EmitFifo()
    {
        var r = NewFrame();
        r.AllocAudio(OutputParameters.SampleFormat, OutputParameters.ChannelLayout, _fifoSamples, OutputParameters.SampleRate);
        for (int p = 0; p < _fifo.Length; p++) _fifo[p].AsSpan(0, _fifoSamples * UnitBytes).CopyTo(r.AudioData(p));
        r.Pts = _fifoPts;
        r.Duration = _fifoSamples;
        _fifoSamples = 0;
        _out.Enqueue(r);
    }

    public void SendEof()
    {
        if (_chain is not null)
        {
            _chain.SendEof();
            PullAudioChain();
        }
        _audio?.SendEof(_converted);
        ForwardAudio();
        if (_fifoSamples > 0) EmitFifo();
    }

    public bool TryReceive(Frame f)
    {
        if (OutputParameters.CodecType == MediaType.Video) return _chain!.TryReceive(f);
        if (!_out.TryDequeue(out var r)) return false;
        f.MoveFrom(r);
        Recycle(r);
        return true;
    }

    public void Dispose()
    {
        while (_out.TryDequeue(out var f)) f.Dispose();
        _audio?.Dispose();
        _chain?.Dispose();
    }
}
