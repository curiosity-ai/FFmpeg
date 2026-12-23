using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>
/// Adapts decoded frames to what an encoder accepts. Currently: planar/packed re-layout of the same sample type and
/// re-chunking to the encoder's frame size. SwResample / SwScale / Filter are plugged in here when they are available.
/// </summary>
internal sealed class FrameConverter : IDisposable
{
    public CodecParameters OutputParameters { get; }
    /// <summary>Encoder frame size in samples (0 = pass frames through).</summary>
    public int FrameSize { get; set; }

    private readonly Queue<Frame> _out = new();
    private byte[][] _fifo = [];   // per plane
    private int _fifoSamples;
    private long _nextPts = FFConst.NoPts;

    private FrameConverter(CodecParameters p) => OutputParameters = p;

    public static FrameConverter Create(ToolOptions o, EncoderInfo enc, Frame f, MediaStream st)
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
            (p.SampleRate, p.ChannelLayout) = (f.SampleRate, f.ChannelLayout);
            p.BitsPerRawSample = st.Par.BitsPerRawSample;
            var want = o.SampleFormat != SampleFormat.None ? o.SampleFormat : f.SampleFormat;
            if (enc.SampleFormats is { } sf && !sf.Contains(want))
                want = sf.Contains(want.ToPacked()) ? want.ToPacked() : sf.Contains(want.ToPlanar()) ? want.ToPlanar() : sf[0];
            p.SampleFormat = want;
        }
        return new(p) { _scaleOptions = new() { Flags = o.OutputOptions.TryGetValue("sws_flags", out var sf2) ? SwScale.ScalerOptions.ParseFlags(sf2) : SwScale.SwsFlags.Bicubic } };
    }
    private SwScale.ScalerOptions? _scaleOptions;
    private SwScale.Scaler? _scaler;

    public void Send(Frame f)
    {
        var r = new Frame();
        if (f.IsVideo)
        {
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
        var want = OutputParameters.SampleFormat;
        if (f.SampleFormat == want) r.MoveFrom(f);
        else if (f.SampleFormat.ToPacked() == want.ToPacked())
        {
            r.AllocAudio(want, f.ChannelLayout, f.SampleCount);
            Relayout(f, r);
            r.CopyProps(f);
        }
        else throw FFmpegException.NotSupported($"sample format conversion {f.SampleFormat.Name} -> {want.Name} is not wired up yet");
        if (FrameSize <= 0) { _out.Enqueue(r); return; }
        using (r) Rechunk(r);
    }

    private static void Relayout(Frame s, Frame d)
    {
        int ch = s.ChannelLayout.Channels, bps = s.SampleFormat.BytesPerSample, n = s.SampleCount;
        bool toPacked = s.SampleFormat.IsPlanar;
        for (int c = 0; c < ch; c++)
        {
            ReadOnlySpan<byte> src = toPacked ? s.AudioData(c) : s.AudioData(0)[(c * bps)..];
            Span<byte> dst = toPacked ? d.AudioData(0)[(c * bps)..] : d.AudioData(c);
            int ss = toPacked ? bps : bps * ch, ds = toPacked ? bps * ch : bps;
            for (int i = 0; i < n; i++) src.Slice(i * ss, bps).CopyTo(dst.Slice(i * ds, bps));
        }
    }

    private int UnitBytes => OutputParameters.SampleFormat.BytesPerSample * (OutputParameters.SampleFormat.IsPlanar ? 1 : OutputParameters.ChannelLayout.Channels);

    private void Rechunk(Frame f)
    {
        if (_fifo.Length == 0) _fifo = [.. Enumerable.Range(0, f.PlaneCount).Select(_ => new byte[FrameSize * UnitBytes])];
        if (_fifoSamples == 0 || _nextPts == FFConst.NoPts) _nextPts = f.Pts == FFConst.NoPts ? _nextPts : f.Pts - _fifoSamples;
        int pos = 0;
        while (pos < f.SampleCount)
        {
            int n = Math.Min(FrameSize - _fifoSamples, f.SampleCount - pos);
            for (int p = 0; p < f.PlaneCount; p++)
                f.AudioData(p).Slice(pos * UnitBytes, n * UnitBytes).CopyTo(_fifo[p].AsSpan(_fifoSamples * UnitBytes));
            pos += n;
            _fifoSamples += n;
            if (_fifoSamples == FrameSize) EmitFifo();
        }
    }

    private void EmitFifo()
    {
        var r = new Frame();
        r.AllocAudio(OutputParameters.SampleFormat, OutputParameters.ChannelLayout, _fifoSamples, OutputParameters.SampleRate);
        for (int p = 0; p < _fifo.Length; p++) _fifo[p].AsSpan(0, _fifoSamples * UnitBytes).CopyTo(r.AudioData(p));
        r.Pts = _nextPts;
        if (_nextPts != FFConst.NoPts) _nextPts += _fifoSamples;
        _fifoSamples = 0;
        _out.Enqueue(r);
    }

    public void SendEof() { if (_fifoSamples > 0) EmitFifo(); }

    public bool TryReceive(Frame f)
    {
        if (!_out.TryDequeue(out var r)) return false;
        f.MoveFrom(r);
        return true;
    }

    public void Dispose() { while (_out.TryDequeue(out var f)) f.Dispose(); }
}
