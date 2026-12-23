using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>
/// Adapts decoded frames to what an encoder accepts. Audio: SwResample through <see cref="AudioAdapter"/> and
/// re-chunking to the encoder's frame size. SwScale / Filter are plugged in here when they are available.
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

    private FrameConverter(CodecParameters p) => OutputParameters = p;

    public static FrameConverter Create(ToolOptions o, EncoderInfo enc, Frame f, MediaStream st, CodecParameters? decoder = null)
    {
        var p = new CodecParameters { SampleAspectRatio = f.SampleAspectRatio, FrameRate = st.AvgFrameRate, CodecId = enc.Id };
        if (f.IsVideo)
        {
            p.CodecType = MediaType.Video;
            (p.Width, p.Height, p.PixelFormat) = (f.Width, f.Height, o.PixelFormat != PixelFormat.None ? o.PixelFormat : f.PixelFormat);
            (p.ColorRange, p.ColorPrimaries, p.ColorTransfer, p.ColorSpace, p.ChromaLocation) = (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation);
            p.BitsPerRawSample = st.Par.BitsPerRawSample;
            if (o.OutputOptions.TryGetValue("s", out var size))
            {
                var wh = size.Split('x');
                (p.Width, p.Height) = (int.Parse(wh[0]), int.Parse(wh[1]));
            }
            if (enc.PixelFormats is { } pf && !pf.Contains(p.PixelFormat)) throw FFmpegException.NotSupported($"encoder {enc.Name} does not accept {PixelFormats.GetName(p.PixelFormat)}");
        }
        else
        {
            p.CodecType = MediaType.Audio;
            var c = new FrameConverter(p) { _audio = AudioAdapter.Create(o, enc, f, p) };
            p.BitsPerRawSample = c._audio.IsPassThrough(f) ? Math.Min((decoder ?? st.Par).BitsPerRawSample, p.SampleFormat.BytesPerSample * 8) : 0;
            // encoders without AV_CODEC_CAP_VARIABLE_FRAME_SIZE get the size of the first frame unless -frame_size is given
            if (enc.FrameSizeFromInput) p.FrameSize = o.OutputOptions.GetInt("frame_size", f.SampleCount);
            return c;
        }
        return new(p) { _scaleOptions = new() { Flags = o.OutputOptions.TryGetValue("sws_flags", out var sf2) ? SwScale.ScalerOptions.ParseFlags(sf2) : SwScale.SwsFlags.Bicubic } };
    }
    private SwScale.ScalerOptions? _scaleOptions;
    private SwScale.Scaler? _scaler;

    public void Send(Frame f)
    {
        if (f.IsVideo)
        {
            var r = new Frame();
            if (f.PixelFormat != OutputParameters.PixelFormat || f.Width != OutputParameters.Width || f.Height != OutputParameters.Height)
            {
                var op = OutputParameters;
                _scaler ??= new(f.Width, f.Height, f.PixelFormat, op.Width, op.Height, op.PixelFormat, _scaleOptions! with { SrcRange = f.ColorRange, DstRange = f.ColorRange,
                    SrcColorSpace = f.ColorSpace, DstColorSpace = f.ColorSpace, SrcChromaLocation = f.ChromaLocation, DstChromaLocation = f.ChromaLocation });
                r.AllocVideo(op.PixelFormat, op.Width, op.Height);
                _scaler.Scale(f, r);
                r.CopyProps(f);
                f.Unref();
                _out.Enqueue(r);
                return;
            }
            r.MoveFrom(f);
            _out.Enqueue(r);
            return;
        }
        _audio!.Send(f, _converted);
        ForwardAudio();
    }

    private void ForwardAudio()
    {
        var tb = new Rational(1, OutputParameters.SampleRate);
        while (_converted.TryDequeue(out var c))
        {
            if (TimeBase.Num != 0 && TimeBase != tb && c.Pts != FFConst.NoPts) c.Pts = MathUtil.RescaleQ(c.Pts, tb, TimeBase);
            if (FrameSize <= 0 || _fifoSamples == 0 && c.SampleCount == FrameSize) { _out.Enqueue(c); continue; }
            Rechunk(c);
            _audio!.Recycle(c);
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
        var r = _audio!.NewFrame();
        r.AllocAudio(OutputParameters.SampleFormat, OutputParameters.ChannelLayout, _fifoSamples, OutputParameters.SampleRate);
        for (int p = 0; p < _fifo.Length; p++) _fifo[p].AsSpan(0, _fifoSamples * UnitBytes).CopyTo(r.AudioData(p));
        r.Pts = _fifoPts;
        r.Duration = _fifoSamples;
        _fifoSamples = 0;
        _out.Enqueue(r);
    }

    public void SendEof()
    {
        _audio?.SendEof(_converted);
        ForwardAudio();
        if (_fifoSamples > 0) EmitFifo();
    }

    public bool TryReceive(Frame f)
    {
        if (!_out.TryDequeue(out var r)) return false;
        f.MoveFrom(r);
        _audio?.Recycle(r);
        return true;
    }

    public void Dispose()
    {
        while (_out.TryDequeue(out var f)) f.Dispose();
        _audio?.Dispose();
    }
}
