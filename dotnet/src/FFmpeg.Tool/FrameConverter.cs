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

    /// <summary>-reinit_filter 0: frames of another format reach the encoder unchanged.</summary>
    private bool _keepFormat;

    private FrameConverter(CodecParameters p) => OutputParameters = p;

    public static FrameConverter Create(ToolOptions o, EncoderInfo enc, Frame f, MediaStream st, CodecParameters? decoder = null)
    {
        var p = new CodecParameters { SampleAspectRatio = f.SampleAspectRatio, FrameRate = st.AvgFrameRate, CodecId = enc.Id };
        if (f.IsVideo)
        {
            p.CodecType = MediaType.Video;
            (p.Width, p.Height, p.PixelFormat) = (f.Width, f.Height, o.PixelFormat != PixelFormat.None ? o.PixelFormat : f.PixelFormat);
            (p.ColorRange, p.ColorPrimaries, p.ColorTransfer, p.ColorSpace, p.ChromaLocation) = (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation);
            bool top = (f.Flags & FrameFlags.TopFieldFirst) != 0;
            p.FieldOrder = (f.Flags & FrameFlags.Interlaced) == 0 ? FieldOrder.Progressive
                : enc.Id == CodecId.Mjpeg ? top ? FieldOrder.TT : FieldOrder.BB : top ? FieldOrder.TB : FieldOrder.BT;
            p.BitsPerRawSample = st.Par.BitsPerRawSample;
            bool tff = (f.Flags & FrameFlags.TopFieldFirst) != 0, mjpeg = enc.Id == CodecId.Mjpeg;
            bool interlaced = (f.Flags & FrameFlags.Interlaced) != 0 || o.OutputOptions.TryGetValue("flags", out var fl) && (fl.Contains("ilme") || fl.Contains("ildct"));
            p.FieldOrder = !interlaced ? FieldOrder.Progressive
                : mjpeg ? (tff ? FieldOrder.TT : FieldOrder.BB) : tff ? FieldOrder.TB : FieldOrder.BT;
            if (enc.PixelFormats is { } pf && !pf.Contains(p.PixelFormat)) throw FFmpegException.NotSupported($"encoder {enc.Name} does not accept {PixelFormats.GetName(p.PixelFormat)}");
        }
        else
        {
            p.CodecType = MediaType.Audio;
            var c = new FrameConverter(p) { _audio = AudioAdapter.Create(o, enc, f, p) };
            p.BitsPerRawSample = c._audio.IsPassThrough(f) ? Math.Min((decoder ?? st.Par).BitsPerRawSample, p.SampleFormat.BytesPerSample * 8) : 0;
            // encoders without AV_CODEC_CAP_VARIABLE_FRAME_SIZE get the size of the first frame unless -frame_size is given
            if (enc.FrameSizeFromInput) p.FrameSize = o.OutputOptions.GetInt("frame_size", c._audio.IsPassThrough(f) ? f.SampleCount : ConvertedSize(o, enc, f, st.Par));
            return c;
        }
        return new(p) { _keepFormat = o.InputOptions.GetInt("reinit_filter", 1) == 0 };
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

    public void Send(Frame f)
    {
        if (f.IsVideo)
        {
            var r = new Frame();
            if (f.PixelFormat != OutputParameters.PixelFormat && !_keepFormat) throw FFmpegException.NotSupported($"pixel format conversion {PixelFormats.GetName(f.PixelFormat)} -> {PixelFormats.GetName(OutputParameters.PixelFormat)} is not wired up yet");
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
