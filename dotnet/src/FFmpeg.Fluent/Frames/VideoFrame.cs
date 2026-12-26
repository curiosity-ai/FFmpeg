using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Fluent;

/// <summary>A decoded picture. It is only valid inside the handler that gets it.</summary>
public sealed class VideoFrame
{
    private Frame? _frame;

    internal VideoFrame() { }

    internal void Set(Frame? frame, long index, TimeSpan time) => (_frame, Index, Time) = (frame, index, time);

    private Frame Frame => _frame ?? throw new ObjectDisposedException(nameof(VideoFrame), "The picture is only valid inside the handler. Copy what is needed later.");

    /// <summary>0 for the first picture.</summary>
    public long Index { get; private set; }
    /// <summary>When it is shown.</summary>
    public TimeSpan Time { get; private set; }
    /// <summary>In pixels.</summary>
    public int Width => Frame.Width;
    /// <summary>In pixels.</summary>
    public int Height => Frame.Height;
    /// <summary>Such as "yuv420p" or "bgra".</summary>
    public string PixelFormat => PixelFormats.GetName(Frame.PixelFormat);
    /// <summary>1 for packed formats such as "bgra", 3 for "yuv420p".</summary>
    public int PlaneCount => PixelFormats.Get(Frame.PixelFormat).PlaneCount;
    /// <summary>The size that <see cref="CopyTo"/> needs.</summary>
    public int ByteCount => PixelFormats.GetBufferSize(Frame.PixelFormat, Frame.Width, Frame.Height);

    /// <summary>Rows of a plane; the planes with colour can have fewer than the picture.</summary>
    /// <param name="plane">0 for the first.</param>
    public int RowCount(int plane = 0) => PixelFormats.Get(Frame.PixelFormat).PlaneHeight(plane, Frame.Height);

    /// <summary>One row without padding, directly from the decoder's memory.</summary>
    /// <param name="y">0 for the top.</param>
    /// <param name="plane">0 for the first.</param>
    public ReadOnlySpan<byte> Row(int y, int plane = 0)
    {
        var f = Frame;
        var d = PixelFormats.Get(f.PixelFormat);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)plane, (uint)d.PlaneCount, nameof(plane));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)d.PlaneHeight(plane, f.Height), nameof(y));
        return f.Row(plane, y, d.LineSize(plane, f.Width));
    }

    /// <summary>Copies all planes one after the other, without padding.</summary>
    /// <param name="destination">At least <see cref="ByteCount"/> bytes.</param>
    public void CopyTo(Span<byte> destination)
    {
        for (int p = 0, n = PlaneCount; p < n; p++)
            for (int y = 0, rows = RowCount(p); y < rows; y++)
            {
                var row = Row(y, p);
                row.CopyTo(destination);
                destination = destination[row.Length..];
            }
    }

    /// <summary>All planes one after the other, without padding.</summary>
    public byte[] ToArray()
    {
        var r = new byte[ByteCount];
        CopyTo(r);
        return r;
    }
}

/// <summary>Sound as interleaved samples between -1 and 1. It is only valid inside the handler that gets it.</summary>
public readonly ref struct AudioBlock
{
    internal AudioBlock(ReadOnlySpan<float> samples, int channels, int sampleRate, TimeSpan time)
    {
        Samples = samples;
        (Channels, SampleRate, Time) = (channels, sampleRate, time);
    }

    /// <summary>One value for each channel, then the next.</summary>
    public ReadOnlySpan<float> Samples { get; }
    /// <summary>Number of channels.</summary>
    public int Channels { get; }
    /// <summary>Samples per second.</summary>
    public int SampleRate { get; }
    /// <summary>When the first sample is heard.</summary>
    public TimeSpan Time { get; }
    /// <summary>Samples of one channel.</summary>
    public int Length => Samples.Length / Channels;
}

/// <summary>Hands pictures to a handler. It gets the frames themselves, nothing is copied.</summary>
internal sealed class FrameSink(Action<VideoFrame> handler) : Muxer
{
    private readonly VideoFrame _frame = new();
    private long _count;

    public static MuxerInfo Format(Action<VideoFrame> handler) => new("frames", "", CodecId.Wrapped_avframe, CodecId.None, () => new FrameSink(handler), NoFile: true);

    public override void WriteHeader() { }

    public override void WritePacket(Packet pkt)
    {
        if (pkt.WrappedFrame is not { PlaneCount: > 0 } f) return;
        long us = pkt.Pts == FFConst.NoPts ? 0 : MathUtil.RescaleQ(pkt.Pts, Streams[pkt.StreamIndex].TimeBase, Rational.TimeBaseQ);
        _frame.Set(f, _count++, TimeSpan.FromMicroseconds(us));
        try { handler(_frame); }
        finally { _frame.Set(null, 0, default); }
    }
}

/// <summary>Hands sound to a handler.</summary>
internal sealed class SampleSink(Action<AudioBlock> handler) : Muxer
{
    private float[] _samples = [];

    public static MuxerInfo Format(Action<AudioBlock> handler) => new("samples", "", CodecId.None, CodecId.Pcm_f32le, () => new SampleSink(handler), NoFile: true);

    public override void WriteHeader() { }

    public override void WritePacket(Packet pkt)
    {
        var st = Streams[pkt.StreamIndex];
        int n = pkt.Size / 4;
        if (n == 0) return;
        if (_samples.Length < n) _samples = new float[n];
        Bytes.Read(pkt.Data[..(4 * n)], _samples.AsSpan(0, n));
        long us = pkt.Pts == FFConst.NoPts ? 0 : MathUtil.RescaleQ(pkt.Pts, st.TimeBase, Rational.TimeBaseQ);
        handler(new(_samples.AsSpan(0, n), st.Par.ChannelLayout.Channels, st.Par.SampleRate, TimeSpan.FromMicroseconds(us)));
    }
}

/// <summary>Pictures of the program as an input.</summary>
internal sealed class FrameSource(int width, int height, Rational rate, PixelFormat format, IEnumerable<ReadOnlyMemory<byte>> frames) : Demuxer
{
    private readonly IEnumerator<ReadOnlyMemory<byte>> _frames = frames.GetEnumerator();
    private readonly int _size = PixelFormats.GetBufferSize(format, width, height);
    private long _count;

    public static DemuxerInfo Format(int width, int height, Rational rate, PixelFormat format, IEnumerable<ReadOnlyMemory<byte>> frames) =>
        new("frames", "", null, () => new FrameSource(width, height, rate, format, frames), NoFile: true);

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.Par.Width, st.Par.Height, st.Par.PixelFormat) = (MediaType.Video, CodecId.Rawvideo, width, height, format);
        st.SetTimeBase(rate.Den, rate.Num);
        (st.AvgFrameRate, st.RealFrameRate) = (rate, rate);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!_frames.MoveNext()) return false;
        var data = _frames.Current.Span;
        if (data.Length != _size) throw new ArgumentException($"Picture {_count} has {data.Length} bytes instead of {_size}.");
        pkt.CopyFrom(data);
        (pkt.StreamIndex, pkt.Pts, pkt.Dts, pkt.Duration) = (0, _count, _count, 1);
        pkt.Flags |= PacketFlags.Key;
        _count++;
        return true;
    }

    public override void Dispose()
    {
        _frames.Dispose();
        base.Dispose();
    }
}

/// <summary>Sound of the program as an input.</summary>
internal sealed class SampleSource(int sampleRate, int channels, IEnumerable<ReadOnlyMemory<float>> blocks) : Demuxer
{
    private readonly IEnumerator<ReadOnlyMemory<float>> _blocks = blocks.GetEnumerator();
    private long _position;

    public static DemuxerInfo Format(int sampleRate, int channels, IEnumerable<ReadOnlyMemory<float>> blocks) =>
        new("samples", "", null, () => new SampleSource(sampleRate, channels, blocks), NoFile: true);

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.Par.SampleRate, st.Par.ChannelLayout, st.Par.BlockAlign) = (MediaType.Audio, CodecId.Pcm_f32le, sampleRate, ChannelLayout.Default(channels), 4 * channels);
        st.SetTimeBase(1, sampleRate);
    }

    public override bool ReadPacket(Packet pkt)
    {
        ReadOnlyMemory<float> data;
        do
        {
            if (!_blocks.MoveNext()) return false;
            data = _blocks.Current;
        }
        while (data.IsEmpty);
        if (data.Length % channels != 0) throw FFmpegException.InvalidArgument($"A block of {data.Length} samples does not fit {channels} channels");
        Bytes.Write(data.Span, pkt.Alloc(4 * data.Length));
        int n = data.Length / channels;
        (pkt.StreamIndex, pkt.Pts, pkt.Dts, pkt.Duration) = (0, _position, _position, n);
        pkt.Flags |= PacketFlags.Key;
        _position += n;
        return true;
    }

    public override void Dispose()
    {
        _blocks.Dispose();
        base.Dispose();
    }
}
