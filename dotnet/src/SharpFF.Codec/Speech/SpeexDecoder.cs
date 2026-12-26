// Port of libavcodec/speexdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

/// <summary>Speex: CELP for the band up to 4 kHz, and up to two higher bands that are coded relative to the one below.</summary>
internal sealed class SpeexDecoder : Decoder
{
    private const int LayerSamples = 160;

    /// <summary>Mode: number of high bands. FrameSize: distance between the frames in a packet, which can be less than their length.</summary>
    private readonly int _mode, _channels, _frameSize, _framesPerPacket;
    /// <summary>Size of the packets of a container that pads them, or 0.</summary>
    private readonly int _packetSize;
    private readonly SpeexNarrowBand _narrow = new();
    private readonly SpeexHighBand[] _high;
    private readonly float[] _samples;
    private float _balance = 1f, _energyRatio = .5f, _left = 1f, _right = 1f;

    private readonly Packet _rest = new();
    private int _restAt;
    private PtsCorrection _timestamps = new();

    public SpeexDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        int rate = Par.SampleRate, bitRate = 0;
        ReadOnlySpan<byte> extra = Par.ExtraData;
        if (extra.Length >= 80) (rate, _mode, _channels, bitRate, _frameSize, _framesPerPacket) = ReadHeader(extra);
        else
        {
            _channels = Par.ChannelLayout.Channels;
            if (rate <= 0) throw SharpFFException.InvalidData("no sample rate");
            if (_channels is <= 0 or > 2) throw SharpFFException.InvalidData("invalid number of channels");
            _mode = rate switch { 8000 => 0, 16000 => 1, _ => 2 };
            (_frameSize, _framesPerPacket) = (LayerSamples << _mode, 64);
        }
        if (Par.CodecTag == Bytes.Tag("SPXN"))
        {
            if (extra.Length < 47) throw SharpFFException.InvalidData("Missing or invalid extradata.");
            int quality = extra[37];
            if (quality > 10) throw SharpFFException.NotSupported($"Unsupported quality mode {quality}.");
            _packetSize = ((ReadOnlySpan<byte>)[5, 10, 15, 20, 20, 28, 28, 38, 38, 46, 62])[quality];
            rate = Par.SampleRate;
            if (rate <= 0) throw SharpFFException.InvalidData("no sample rate");
            (_mode, _channels, _frameSize, _framesPerPacket) = (0, 1, LayerSamples, 1);
        }
        if (bitRate > 0) Par.BitRate = bitRate;
        Par.ChannelLayout = ChannelLayout.Unspecified(_channels);
        Par.SampleRate = rate;
        Par.SampleFormat = SampleFormat.Flt;

        _high = new SpeexHighBand[_mode];
        for (int i = 0; i < _mode; i++) _high[i] = new(i + 1);
        _samples = new float[MathUtil.Align(_frameSize * _framesPerPacket, 4) * _channels + (LayerSamples << _mode)];
    }

    private static (int Rate, int Mode, int Channels, int BitRate, int FrameSize, int FramesPerPacket) ReadHeader(ReadOnlySpan<byte> extra)
    {
        int at = extra.IndexOf("Speex   "u8);
        if (at < 0) throw SharpFFException.InvalidData("no Speex header");
        Span<byte> x = stackalloc byte[80];
        x.Clear();
        extra = extra[at..];
        extra[..Math.Min(extra.Length, x.Length)].CopyTo(x);

        int rate = Int(x, 36), mode = Int(x, 40), channels = Int(x, 48), frameSize = Int(x, 56), perPacket = Int(x, 64);
        if (rate <= 0) throw SharpFFException.InvalidData("invalid sample rate");
        if (mode is < 0 or > 2) throw SharpFFException.InvalidData("invalid mode");
        if (Int(x, 44) != 4) throw SharpFFException.InvalidData("invalid version of the bitstream");
        if (channels is <= 0 or > 2) throw SharpFFException.InvalidData("invalid number of channels");
        int twice = mode > 1 ? 1 : 0;
        if (frameSize < LayerSamples << twice || frameSize > int.MaxValue >> twice) throw SharpFFException.InvalidData("invalid frame size");
        frameSize = Math.Min(frameSize << twice, LayerSamples << mode);
        if (perPacket is <= 0 or > 64) throw SharpFFException.InvalidData("invalid number of frames per packet");
        return (rate, mode, channels, Int(x, 52), frameSize, perPacket);

        static int Int(ReadOnlySpan<byte> x, int at) => BinaryPrimitives.ReadInt32LittleEndian(x[at..]);
    }

    protected override void ResetState()
    {
        _rest.Unref();
        _timestamps = new();
    }

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        int used = DecodeOne(pkt, 0);
        if (used >= pkt.Size) return;
        _rest.Ref(pkt); // the caller may release the packet before it takes all frames
        _restAt = used;
    }

    /// <summary>A packet can hold more frames than its header says; they come without time stamps.</summary>
    protected override bool DecodeRest()
    {
        if (_rest.Size == 0) return false;
        int used = int.MaxValue;
        try { used = DecodeOne(_rest, _restAt); }
        finally
        {
            if (used < _rest.Size - _restAt) _restAt += used;
            else _rest.Unref();
        }
        return true;
    }

    private int DecodeOne(Packet pkt, int at)
    {
        var data = pkt.Data[at..];
        var br = new BitReader(data, _packetSize != 0 && data.Length == 62 ? _packetSize : data.Length);
        var samples = _samples.AsSpan();
        int count = 0;
        do
        {
            var frame = samples[(count * _frameSize)..];
            int room = (_framesPerPacket - count) * _frameSize;
            if (_mode == 0) _narrow.Decode(ref br, frame, default, this);
            else DecodeBands(ref br, _mode, frame, default, room);
            if (_channels == 2) MakeStereo(frame[..(2 * _frameSize)]);
            count++;
        }
        while (count < _framesPerPacket && br.BitsLeft >= 5 && br.Peek(5) != 15);

        var f = NewFrame();
        f.AllocAudio(SampleFormat.Flt, Par.ChannelLayout, count * _frameSize, Par.SampleRate);
        samples = samples[..(count * _frameSize * _channels)];
        SpeexDsp.Scale(samples, 1f / 32768f);
        var dst = f.AudioData(0);
        for (int i = 0; i < samples.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(dst[(4 * i)..], samples[i]);
        if (at == 0) SetTiming(f, pkt);
        f.BestEffortTimestamp = _timestamps.Guess(f.Pts, f.PktDts);
        f.IsKey = true;
        Output(f);
        return br.Position + 7 >> 3;
    }

    /// <summary>Decodes a high band after the one below it. The upper half of x serves as a buffer for the innovation of that.</summary>
    private void DecodeBands(ref BitReader br, int band, Span<float> x, Span<float> innovation, int room)
    {
        int half = LayerSamples << band - 1;
        if (room < 2 * half) throw SharpFFException.InvalidData("frame is too short for its bands");
        x = x[..(2 * half)];
        float[] gains, levels;
        if (band == 1)
        {
            _narrow.Decode(ref br, x, x[half..], this);
            (gains, levels) = (_narrow.PiGain, _narrow.Level);
        }
        else
        {
            DecodeBands(ref br, band - 1, x, x[half..], room);
            (gains, levels) = (_high[band - 2].PiGain, _high[band - 2].Level);
        }
        _high[band - 1].Decode(ref br, x, innovation, gains, levels);
    }

    // ---------------------------------------------------------------- in-band messages

    public void ReadMessage(ref BitReader br)
    {
        int id = (int)br.Read(4);
        if (id != 9)
        {
            br.Skip(id switch { < 2 => 1, < 8 => 4, < 10 => 8, < 12 => 16, < 14 => 32, _ => 64 });
            return;
        }
        float sign = br.ReadBit() ? -1f : 1f;
        _balance = (float)Math.Exp(sign * .25f * br.Read(5));
        _energyRatio = SpeexTables.EnergyRatio[(int)br.Read(2)];
    }

    /// <summary>speex_decode_stereo: the first half of x becomes pairs.</summary>
    private void MakeStereo(Span<float> x)
    {
        float right = 1f / MathF.Sqrt(_energyRatio * (1f + _balance)), left = MathF.Sqrt(_balance) * right;
        for (int i = x.Length / 2 - 1; i >= 0; i--)
        {
            float v = x[i];
            _left = _left * 0.98f + left * 0.02f;
            _right = _right * 0.98f + right * 0.02f;
            x[2 * i] = _left * v;
            x[2 * i + 1] = _right * v;
        }
    }
}
