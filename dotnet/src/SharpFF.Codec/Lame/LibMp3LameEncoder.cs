// Port of libavcodec/libmp3lame.c (LGPL-2.1-or-later; Copyright (c) 2002 Lennert Buytenhek).
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics.Tensors;
using SharpFF.Codec.MpegAudio;
using SharpFF.Util;

namespace SharpFF.Codec.Lame;

/// <summary>The MP3 encoder LAME.</summary>
public sealed class LibMp3LameEncoder : Encoder
{
    private const int QpToLambda = 118;
    /// <summary>LAME_MAXMP3BUFFER: room that a call of the library may need.</summary>
    private const int CallSize = 16384 + 128 * 1024;
    internal static int[] SampleRates { get; } = [44100, 48000, 32000, 22050, 24000, 16000, 11025, 12000, 8000];

    private readonly LameEncoder _lame;
    private readonly AudioFrameQueue _queue;
    private readonly SampleFormat _format;
    private readonly int _channels;
    private readonly float[][] _samples;
    /// <summary>Bytes of the stream that are not in a packet yet.</summary>
    private readonly byte[] _stream = new byte[2 * CallSize];
    private int _length;

    public LibMp3LameEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
    {
        _channels = Par.ChannelLayout.Channels;
        _format = Par.SampleFormat;
        if (_channels is < 1 or > 2) throw SharpFFException.InvalidArgument($"libmp3lame: unsupported channel count {_channels}");
        if (!SampleRates.Contains(Par.SampleRate)) throw SharpFFException.InvalidArgument($"libmp3lame: unsupported sample rate {Par.SampleRate}");
        if (_format is not (SampleFormat.S16P or SampleFormat.S32P or SampleFormat.FltP))
            throw SharpFFException.InvalidArgument($"libmp3lame: unsupported sample format {_format}");

        long bitRate = Option("b", "ab") is { } b ? (long)Number(b) : 0;
        if (bitRate < 0) throw SharpFFException.InvalidArgument($"invalid bit rate {bitRate}");
        var mode = LameRateMode.Cbr;
        float quality = 4;
        if (Option("q", "aq", "qscale") is { } q)
        {
            mode = LameRateMode.Vbr;
            quality = Math.Clamp((int)Math.Clamp(QpToLambda * Number(q), int.MinValue, int.MaxValue) / (float)QpToLambda, 0, 9.999f);
        }
        else if (bitRate != 0 && IntOption("abr", 0, 0, 1) != 0) mode = LameRateMode.Abr;
        int level = IntOption("compression_level", -1, int.MinValue, int.MaxValue);

        _lame = new LameEncoder(new LameSettings
        {
            SampleRate = Par.SampleRate,
            Channels = _channels,
            Mode = mode,
            BitRateKbps = (int)(bitRate / 1000),
            VbrQuality = quality,
            Quality = level == -1 ? -1 : Math.Clamp(level, 0, 9),
            LowPass = IntOption("cutoff", 0, int.MinValue, int.MaxValue),
            JointStereo = IntOption("joint_stereo", 1, 0, 1) != 0,
            Reservoir = IntOption("reservoir", 1, 0, 1) != 0,
            Copyright = IntOption("copyright", 0, 0, 1) != 0,
            Original = IntOption("original", 1, 0, 1) != 0,
            StrictIso = Option("strict") switch { null or "normal" or "unofficial" or "experimental" => 0, "strict" => 1, "very" => 2, var s => (int)Number(s) } >= 1,
        });

        Par.CodecId = CodecId.Mp3;
        Par.CodecType = MediaType.Audio;
        Par.FrameSize = _lame.FrameSize;
        Par.InitialPadding = LameEncoder.EncoderDelay + MpaHeader.DecoderDelay;
        Par.BitRate = bitRate;
        Par.BlockAlign = Par.BitsPerCodedSample = Par.BitsPerRawSample = 0;
        Par.ExtraData = [];
        _queue = new AudioFrameQueue(Par.SampleRate, TimeBase, Par.InitialPadding);
        _samples = new float[_channels][];
        for (int ch = 0; ch < _channels; ch++) _samples[ch] = new float[_lame.FrameSize];
    }

    private string? Option(params ReadOnlySpan<string> names)
    {
        foreach (string n in names)
            if (Options.TryGetValue(n, out var v)) return v;
        return null;
    }

    /// <summary>A number with the decimal and binary suffixes.</summary>
    private static double Number(string text)
    {
        ReadOnlySpan<char> s = text.AsSpan().Trim();
        double unit = 1000;
        if (s.EndsWith("i", StringComparison.Ordinal))
        {
            unit = 1024;
            s = s[..^1];
        }
        double scale = s.Length == 0 ? 1 : s[^1] switch { 'k' or 'K' => unit, 'M' => unit * unit, 'G' => unit * unit * unit, _ => 1 };
        if (scale != 1) s = s[..^1];
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
            throw SharpFFException.InvalidArgument($"invalid number '{text}'");
        return v * scale;
    }

    private int IntOption(string name, int def, int min, int max)
    {
        if (Option(name) is not { } v) return def;
        double d = v switch { "true" or "yes" or "y" or "on" or "enable" => 1, "false" or "no" or "n" or "off" or "disable" => 0, _ => Number(v) };
        if (d < min || d > max) throw SharpFFException.OutOfRange($"value {v} for option '{name}' is out of range [{min} - {max}]");
        return (int)d;
    }

    protected override void Encode(Frame frame)
    {
        int n = frame.SampleCount;
        if (frame.SampleFormat != _format || frame.ChannelLayout.Channels != _channels || n < 1 || n > _lame.FrameSize)
            throw SharpFFException.InvalidArgument("unexpected audio frame format");
        for (int ch = 0; ch < _channels; ch++) Convert(frame.AudioData(ch), _samples[ch].AsSpan(0, n));
        _length += _lame.Encode(_samples[0].AsSpan(0, n), _channels == 2 ? _samples[1].AsSpan(0, n) : default, _stream.AsSpan(_length));
        _queue.Add(frame);
        // one packet for each frame at most, more follow at the end
        TakePacket();
    }

    protected override void Drain()
    {
        if (!_queue.Used) return;
        _length += _lame.Flush(_stream.AsSpan(_length));
        while (TakePacket()) { }
    }

    /// <summary>To floats in the range of 16 bits.</summary>
    private void Convert(ReadOnlySpan<byte> source, Span<float> d)
    {
        switch (_format)
        {
            case SampleFormat.S16P:
                for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadInt16LittleEndian(source[(i * 2)..]);
                break;
            case SampleFormat.S32P:
                for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadInt32LittleEndian(source[(i * 4)..]) * (1f / 65536);
                break;
            default:
                Bytes.Read(source[..(d.Length * 4)], d);
                TensorPrimitives.Multiply(d, 32768f, d);
                if (!float.IsFinite(TensorPrimitives.MaxMagnitude(d))) throw SharpFFException.InvalidData("libmp3lame: input contains NaN or infinity");
                break;
        }
    }

    private bool TakePacket()
    {
        if (_length < 4) return false;
        int result = MpaHeader.Decode(BinaryPrimitives.ReadUInt32BigEndian(_stream), out var header);
        if (result < 0) throw new InvalidOperationException("libmp3lame: invalid mp3 header at start of buffer");
        if (result > 0) throw SharpFFException.InvalidData("libmp3lame: free format output not supported");
        int size = header.FrameSize;
        if (size > _length) return false;
        var pkt = NewPacket();
        _stream.AsSpan(0, size).CopyTo(pkt.Alloc(size));
        _length -= size;
        _stream.AsSpan(size, _length).CopyTo(_stream);
        _queue.Remove(_lame.FrameSize, pkt);
        pkt.Dts = pkt.Pts;
        pkt.TimeBase = TimeBase;
        pkt.Flags |= PacketFlags.Key;
        Output(pkt);
        return true;
    }
}
